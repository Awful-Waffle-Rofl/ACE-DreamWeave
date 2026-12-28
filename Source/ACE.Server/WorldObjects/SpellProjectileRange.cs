using ACE.Server.Entity;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// How far a spell projectile may travel from its launch point before the server quietly removes it. Without
    /// this a missed one flies until the 30 second ProjectileTimeout. Rings keep their own rule (BaseRangeConstant).
    /// </summary>
    internal static class SpellProjectileRange
    {
        internal const string MaxDistanceKey = "spell_projectile_max_distance";
        internal const string PlayerWallMaxDistanceKey = "spell_projectile_player_wall_max_distance";

        /// <summary>
        /// TRUE = remove the projectile now. A limit that is not above 0 is off; with the player wall limit off, a
        /// player's wall follows the general one.
        /// </summary>
        /// <param name="alreadyImpacted">it hit something, and its own impact handling removes it after the explosion</param>
        /// <param name="travelled">straight-line distance from the launch point, null when there is none</param>
        internal static bool IsPastLimit(ProjectileSpellType type, bool castByPlayer, bool alreadyImpacted, float? travelled,
            double maxDistance, double playerWallMaxDistance)
        {
            if (type == ProjectileSpellType.Ring || alreadyImpacted || travelled == null)
                return false;

            var limit = type == ProjectileSpellType.Wall && castByPlayer && playerWallMaxDistance > 0 ? playerWallMaxDistance : maxDistance;

            return limit > 0 && travelled.Value > limit;
        }
    }
}
