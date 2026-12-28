using ACE.Entity.Enum;

namespace ACE.Server.QuestTracker.Portals
{
    /// <summary>
    /// Tells a portal weenie nobody can use from one that works, from two stored properties alone.
    ///
    /// A retail "destroyed portal" prop is a decoy: it keeps the real portal's Destination but can neither be used
    /// (ItemUseable = Usable.No) nor walked into (its PhysicsState lacks ReportCollisions, so it never reports a
    /// collision to trigger the teleport). The graph must not route a player to one. A walk-in trap or hotspot is also
    /// Usable.No but DOES report collisions - touching it is how it fires - so it is not a decoy and keeps its edge.
    /// </summary>
    public static class PortalUsability
    {
        /// <summary>
        /// True only when the portal is flagged unusable AND does not report collisions. A missing property is
        /// "unknown", so it never makes a decoy: the edge is kept.
        /// </summary>
        public static bool IsInertDecoy(int? itemUseable, int? physicsState)
        {
            if (itemUseable == null || physicsState == null)
                return false;

            return (itemUseable.Value & (int)Usable.No) != 0
                && (physicsState.Value & (int)PhysicsState.ReportCollisions) == 0;
        }
    }
}
