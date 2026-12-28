using ACE.Entity.Enum;

namespace ACE.Server.WorldEvents.Battle
{
    /// <summary>
    /// Which army a Battle World Event creature fights for. None is every creature that is not part of a Battle
    /// (every other goal, and every creature a Battle spawns that belongs to neither army).
    /// </summary>
    public enum BattleSide
    {
        None = 0,
        A = 1,
        B = 2,
    }

    /// <summary>
    /// The Faction1Bits value each Battle side is stamped with, and its inverse.
    ///
    /// Two armies fight each other through the engine's existing faction-mob rule: ObjectMaint.ApplyFilter hands a
    /// faction mob every monster that is not of its own faction as an attack target, and WeenieObject.SameFaction is a
    /// bit AND, so two creatures carrying DIFFERENT single bits are never the same faction while two carrying the SAME
    /// bit are. The bits are 0x10000 and 0x20000 because every Faction1Bits value on a shipped weenie is 1..1024
    /// (measured against ace_world, 2026-12-06: values 1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024), so neither can
    /// collide with retail content, and both sit far outside FactionBits.ValidFactions (0x7), which only the society
    /// code reads.
    ///
    /// P4 TRAP: a side-stamped creature is hostile to EVERY monster outside its own faction, not just the other army.
    /// ObjectMaint.ApplyFilter hands a faction mob any monster whose faction bits do not overlap its own, and
    /// Creature.CanDamage lets it hurt any of them, so a side None event creature, an Attackable friendly defender or
    /// ordinary wildlife in range is attacked by both armies (and retaliates). So the Battle spawn plan must give every
    /// Attackable Battle creature a side or make its neutrals non-Attackable, and the arena must be chosen clear of
    /// other monsters.
    /// </summary>
    public static class BattleSides
    {
        public const int SideAFactionBits = 0x10000;

        public const int SideBFactionBits = 0x20000;

        /// <summary>The Faction1Bits value for a side, or 0 for <see cref="BattleSide.None"/> (which is never stamped).</summary>
        public static int FactionBitsFor(BattleSide side)
        {
            switch (side)
            {
                case BattleSide.A: return SideAFactionBits;
                case BattleSide.B: return SideBFactionBits;
                default: return 0;
            }
        }

        /// <summary>
        /// The side a Faction1Bits value belongs to: an exact match on one of the two Battle values, else None. Exact on
        /// purpose - <see cref="SpawnedCreatureHostility.StampBattleSide"/> overwrites the property, so a Battle creature
        /// never carries anything else, and a creature that happens to carry other bits is not a Battle creature.
        /// </summary>
        public static BattleSide SideOf(int? faction1Bits)
        {
            if (faction1Bits == SideAFactionBits)
                return BattleSide.A;

            if (faction1Bits == SideBFactionBits)
                return BattleSide.B;

            return BattleSide.None;
        }

        /// <summary>The same lookup over the typed property Creature exposes.</summary>
        public static BattleSide SideOf(FactionBits? faction1Bits) => SideOf((int?)faction1Bits);
    }
}
