using ACE.Server.DriftTiers;

namespace ACE.Server.WorldObjects
{
    partial class Creature
    {
        /// <summary>
        /// The Drift Tier this creature was spawned for (its dial keys), or null for every other creature. In memory only, never
        /// saved: Drift creatures are transient spawns. Stamped BEFORE EnterWorld by DriftSummoner.PrepareSpawn (bosses and adds)
        /// and DriftDefenseRunner.PrepareCreature (trash, escorts, finale bosses; never the defended knight). Read on every hit
        /// against a player by <see cref="DriftDifficulty.PlayerDamageMult"/>.
        /// </summary>
        public DriftTierDialKeys DriftTier { get; set; }
    }
}
