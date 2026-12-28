using System.Threading;

using ACE.Server.HealthFeed;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// Health feed source (Docs/WebClient/health-feed-v1.md). The change counter is bumped by the CreatureVital.Current
    /// setter for health, by EnchantmentManagerWithCaching.ClearCache (maximum health moves with enchantments), and by
    /// the two writers that change a live creature's maximum through its attributes without writing Current
    /// (RaiseSurvivalCreaturePower and @modifyattr).
    ///
    /// Threading of <see cref="ReadHealthPercent"/>: it reads Health.MaxValue, which reads and FILLS the plain
    /// Dictionary caches of EnchantmentManagerWithCaching. A creature a player knows need NOT be in the player's
    /// landblock group (a culled or teleported-from object stays known for a while), so this is safe for a different
    /// reason: the only caller is the feed flush in Player.Player_Tick, and Player_Tick runs only from
    /// Landblock.TickSingleThreadedWork. LandblockManager.Tick calls that pass on the world thread after
    /// TickPhysics and TickMultiThreadedWork have joined their Parallel.ForEach, so no landblock group thread is
    /// running. Do not call it from a multi-threaded tick pass.
    /// </summary>
    partial class Creature : IHealthFeedSource
    {
        private int healthFeedVersion;

        public uint HealthFeedGuid => Guid.Full;

        public int HealthFeedVersion => Volatile.Read(ref healthFeedVersion);

        /// <summary>Called from any thread; an Interlocked increment only (no allocation, no lock).</summary>
        internal void MarkHealthFeedDirty()
        {
            Interlocked.Increment(ref healthFeedVersion);
        }

        /// <summary>
        /// Never a player, nor a Fighting Mule, which the client is told is a player (ClientDescriptionFlags). Any other
        /// pet always. Any other creature only when the client is told it is attackable, so vendors, friendly NPCs and a
        /// pillar that hides its health are left out.
        /// </summary>
        internal bool IsHealthFeedCovered => !(this is Player) && !(this is FightingMule) && (this is Pet || IsSentAsAttackable);

        /// <summary>The percent the feed reports: 100 (nothing to draw) for a creature it does not cover.</summary>
        public byte ReadHealthPercent()
            => IsHealthFeedCovered ? HealthPercent.Of(Health.Current, Health.MaxValue) : HealthPercent.Full;
    }
}
