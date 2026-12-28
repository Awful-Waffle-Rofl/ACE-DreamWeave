using ACE.Entity;
using ACE.Server.TestYourMight;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// Test Your Might Defense: a contestant who dies in the contest respawns at one of the contest's pre-planned, probed points near the circle
    /// instead of at their lifestone. The point is LATCHED in Die() (the one moment the dying player's place and the live contest are both known;
    /// the death chain runs later and the contest may have ended by then), and consumed by the destination chain in ThreadSafeTeleportOnDeath.
    /// Runtime only, never persisted. Every Die() overwrites the latch (null for a non-contestant), the destination read clears it, and the end of
    /// the death chain clears it, so a stale value can never send a later, ordinary death anywhere but the lifestone.
    /// </summary>
    partial class Player
    {
        private Position tymDefenseRespawn;

        /// <summary>
        /// Death-sequence entry (Player.Die, after the re-entry guard): asks the Test Your Might manager where this player respawns and latches
        /// the answer. Null (nothing latched, the lifestone path) for every death that is not a contestant's in a live Defense contest.
        /// </summary>
        internal Position LatchTymDefenseRespawn()
        {
            tymDefenseRespawn = TestYourMightManager.DefenseRespawnFor(this);

            return tymDefenseRespawn;
        }

        /// <summary>The latched respawn point, once: it is cleared as it is read. Null when none is latched.</summary>
        internal Position TakeTymDefenseRespawn()
        {
            var point = tymDefenseRespawn;
            tymDefenseRespawn = null;

            return point;
        }

        /// <summary>Drops the latch (the end of the death chain).</summary>
        internal void ClearTymDefenseRespawn() => tymDefenseRespawn = null;
    }
}
