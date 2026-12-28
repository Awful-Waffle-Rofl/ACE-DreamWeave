using ACE.Entity;
using ACE.Server.QuestTracker.Portals.Nav;

namespace ACE.Server.AutoTest
{
    /// <summary>
    /// The test target of <c>/test navto</c>: what indicator 0 (the quest pin) points at while it is set, in place of the tracked quest's step. Honoured only
    /// while the /test gate is open, so a player without the gate always gets the plain quest behaviour; the first lookup with the gate closed drops it.
    /// Cleared by <c>track</c>, <c>reset quests</c> and logout. One per player, touched on the player's own thread only.
    /// </summary>
    internal sealed class AutoTestNavOverride
    {
        private NavTarget target;

        public NavTarget Target => target;

        public bool Active => target != null;

        public void Set(NavTarget value) => target = value;

        public void Clear() => target = null;

        /// <summary>The target of a destination.</summary>
        public static NavTarget TargetFor(Position dest, string label) =>
            new NavTarget(dest, dest.RealmID, string.IsNullOrEmpty(label) ? "Test target" : label);

        /// <summary>
        /// The lookup answer while the override applies: true with Found(target). False when none is set, or when <paramref name="gateOpen"/> says the gate is
        /// closed (then the override is dropped for good: a gate that closed is not re-trusted when it reopens).
        /// </summary>
        public bool TryLookup(System.Func<bool> gateOpen, out NavTargetLookup lookup)
        {
            lookup = default;

            if (target == null)
                return false;

            if (!gateOpen())
            {
                target = null;
                return false;
            }

            lookup = NavTargetLookup.Found(target);
            return true;
        }
    }
}
