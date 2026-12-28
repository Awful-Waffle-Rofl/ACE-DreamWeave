using ACE.Entity.Enum;
using ACE.Server.WorldObjects;

namespace ACE.Server.QuestStatus
{
    /// <summary>
    /// The single rule for "can this object show a quest marker". Both the live tracker (seed filter, OnTracked) and the
    /// content audit call it; there is no second copy. Two forms of one rule: <see cref="IsCandidate"/> for a live
    /// WorldObject and <see cref="IsCandidateWeenie"/> for a weenie row the audit reads from SQL (a test pins them together).
    ///
    /// A candidate has at least one emote set and is either a non-player Creature, or a non-creature object a player can
    /// use from range: ActivationResponse includes Use (the default when unset) and ItemUseable includes Remote. A live
    /// object is also refused while contained or wielded; a weenie row has no such state, and the audit only reads placed
    /// or generated weenies.
    /// </summary>
    public static class QuestStatusCandidate
    {
        private const int DefaultActivationResponse = (int)ActivationResponse.Use;

        /// <summary>
        /// Types whose constructor runs <c>ActivationResponse |= Use</c> (Portal, HousePortal, Door, Book, Chest, Storage:
        /// Portal.cs, Door.cs, Book.cs, Chest.cs SetEphemeralValues, reached by every constructor and inherited by the
        /// subclasses). A live object of these types always includes Use whatever the stored row says (chests 14538-14541
        /// store 4096), so the weenie form must OR Use in too or it disagrees with the live form. Hooker ORs Emote, not Use.
        /// </summary>
        private static bool ConstructorForcesUse(WeenieType type)
            => type == WeenieType.Portal || type == WeenieType.HousePortal || type == WeenieType.Door
            || type == WeenieType.Book || type == WeenieType.Chest || type == WeenieType.Storage;

        /// <summary>Allocation-free; safe on any thread.</summary>
        public static bool IsCandidate(WorldObject worldObject)
        {
            if (worldObject == null || worldObject is Player)
                return false;

            if (!(worldObject.Biota?.PropertiesEmote?.Count > 0))
                return false;

            if (worldObject is Creature)
                return true;

            if (worldObject.ContainerId.HasValue || worldObject.WielderId.HasValue)
                return false;

            return IsUsedFromRange((int?)worldObject.ItemUseable, (int)worldObject.ActivationResponse);
        }

        /// <summary>
        /// The weenie-row form, for a weenie known to have emotes. <paramref name="itemUseable"/> and
        /// <paramref name="activationResponse"/> are the raw PropertyInt values, null when the weenie has no such row.
        /// </summary>
        public static bool IsCandidateWeenie(long? weenieType, int? itemUseable, int? activationResponse)
        {
            if (!weenieType.HasValue)
                return false;

            var type = (WeenieType)weenieType.Value;

            if (type == WeenieType.Admin || type == WeenieType.Sentinel)
                return false; // Player subclasses

            if (IsCreatureWeenieType(type))
                return true;

            var response = activationResponse ?? DefaultActivationResponse;
            if (ConstructorForcesUse(type))
                response |= (int)ActivationResponse.Use;

            return IsUsedFromRange(itemUseable, response);
        }

        /// <summary>The weenie types WorldObjectFactory builds as a Creature subclass (never a Player).</summary>
        public static bool IsCreatureWeenieType(WeenieType type)
            => type == WeenieType.Creature || type == WeenieType.Cow || type == WeenieType.Vendor
            || type == WeenieType.Pet || type == WeenieType.CombatPet;

        private static bool IsUsedFromRange(int? itemUseable, int activationResponse)
            => (activationResponse & (int)ActivationResponse.Use) != 0
            && itemUseable.HasValue && (itemUseable.Value & (int)Usable.Remote) != 0;
    }
}
