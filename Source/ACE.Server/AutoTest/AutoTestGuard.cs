using ACE.Entity.Enum;
using ACE.Server.Command.Handlers;

namespace ACE.Server.AutoTest
{
    /// <summary>Weenie-type rules for the /test verbs that create things. Pure.</summary>
    internal static class AutoTestGuard
    {
        /// <summary>
        /// Whether <c>kill</c> may spawn and slay a weenie of this type: the two types that die through the creature path with a damage history,
        /// Creature and Cow. Everything else (vendors, pets, admins, fixtures) is refused. The check is on the TYPE only: many placed NPCs are
        /// also Creature, so they are allowed; only the fresh instance <c>kill</c> spawns is ever killed, never a placed one.
        /// </summary>
        public static bool CanKill(WeenieType type) => type == WeenieType.Creature || type == WeenieType.Cow;

        /// <summary>
        /// Whether <c>give</c> may put a weenie of this type in a pack: what /create may make, minus everything that is not a carriable item
        /// (creatures, portals, doors, chests, vendors and other fixtures), which would persist as a broken possession row.
        /// </summary>
        public static bool CanGive(WeenieType type)
        {
            if (!AdminCommands.VerifyCreateWeenieType(type))
                return false;

            switch (type)
            {
                case WeenieType.Creature:
                case WeenieType.Portal:
                case WeenieType.Vendor:
                case WeenieType.HotSpot:
                case WeenieType.Corpse:
                case WeenieType.Cow:
                case WeenieType.Door:
                case WeenieType.Chest:
                case WeenieType.PressurePlate:
                case WeenieType.LifeStone:
                case WeenieType.Switch:
                case WeenieType.PKModifier:
                case WeenieType.AdvocateFane:
                case WeenieType.Hooker:
                case WeenieType.AllegianceBindstone:
                    return false;

                default:
                    return true;
            }
        }
    }
}
