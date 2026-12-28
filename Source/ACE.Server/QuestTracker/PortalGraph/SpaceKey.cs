using System;

using ACE.Server.Pins;

namespace ACE.Server.QuestTracker.Portals
{
    /// <summary>
    /// The space a player or target stands in: the whole overworld (Outdoor), or one dungeon landblock, in one
    /// instance. Building interiors on an outdoor landblock count as Outdoor, because classification is by landblock;
    /// the cell matters only for an outdoor cell in the north-west corner (PinPlaceRule.IsDungeonCell). The instance is Position.Instance, so the same landblock in another realm or ephemeral
    /// instance is a different space.
    /// </summary>
    public readonly struct SpaceKey : IEquatable<SpaceKey>
    {
        private SpaceKey(bool outdoor, ushort landblock, uint instance)
        {
            Outdoor = outdoor;
            Landblock = landblock;
            Instance = instance;
        }

        public bool Outdoor { get; }

        /// <summary>The dungeon landblock; 0 when <see cref="Outdoor"/>.</summary>
        public ushort Landblock { get; }

        public uint Instance { get; }

        public bool IsDungeon => !Outdoor;

        public static SpaceKey ForOutdoor(uint instance) => new SpaceKey(true, 0, instance);

        public static SpaceKey ForDungeon(ushort landblock, uint instance) => new SpaceKey(false, landblock, instance);

        /// <summary>Classify a cell id with the injected dungeon rule.</summary>
        public static SpaceKey Of(uint cellId, uint instance, Func<ushort, bool> isDungeon)
        {
            var lb = (ushort)(cellId >> 16);
            return PinPlaceRule.IsDungeonCell(cellId, isDungeon) ? ForDungeon(lb, instance) : ForOutdoor(instance);
        }

        public bool Equals(SpaceKey other) => Outdoor == other.Outdoor && Landblock == other.Landblock && Instance == other.Instance;
        public override bool Equals(object obj) => obj is SpaceKey o && Equals(o);
        public override int GetHashCode() => HashCode.Combine(Outdoor, Landblock, Instance);
        public static bool operator ==(SpaceKey a, SpaceKey b) => a.Equals(b);
        public static bool operator !=(SpaceKey a, SpaceKey b) => !a.Equals(b);

        public override string ToString() => Outdoor ? $"Outdoor/{Instance:X}" : $"Dungeon 0x{Landblock:X4}/{Instance:X}";
    }
}
