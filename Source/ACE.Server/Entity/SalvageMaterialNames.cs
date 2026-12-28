using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Entity.Enum;

namespace ACE.Server.Entity
{
    /// <summary>
    /// Player-typed salvage material names to <see cref="MaterialType"/>, plus the display and bag-wcid lookups the
    /// bulk salvage withdraw and batch Hammer forging commands share.
    ///
    /// This class owns the canonical MaterialType => salvage bag wcid table (<see cref="BagWcidByMaterial"/>).
    /// <c>Player.MaterialSalvage</c> points at the same dictionary. The table lives here because reading a static
    /// off Player runs Player's static initializer, which needs a world database; reading it from this class does not.
    /// </summary>
    public static class SalvageMaterialNames
    {
        /// <summary>
        /// A lookup table for MaterialType => Salvage Bag WCIDs. The five category headers (Cloth, Gems, Metal, Stone, Wood) map to 0.
        /// </summary>
        public static readonly Dictionary<int, int> BagWcidByMaterial = new Dictionary<int, int>()
        {
            {1, 20983},     // Ceramic
            {2, 21067},     // Porcelain
            {3, 0},         // ======= Cloth =======
            {4, 20987},     // Linen
            {5, 20992},     // Satin
            {6, 21076},     // Silk
            {7, 20994},     // Velvet
            {8, 20995},     // Wool
            {9, 0},         // ======= Gems =======
            {10, 21034},    // Agate
            {11, 21035},    // Amber
            {12, 21036},    // Amethyst
            {13, 21037},    // Aquamarine
            {14, 21038},    // Azurite
            {15, 21039},    // Black Garnet
            {16, 21040},    // Black Opal
            {17, 21041},    // Bloodstone
            {18, 21043},    // Carnelian
            {19, 21044},    // Citrine
            {20, 21046},    // Diamond
            {21, 21048},    // Emerald
            {22, 21049},    // Fire Opal
            {23, 21050},    // Green Garnet
            {24, 21051},    // Green Jade
            {25, 21053},    // Hematite
            {26, 21054},    // Imperial Topaz
            {27, 21056},    // Jet
            {28, 21057},    // Lapis Lazuli
            {29, 21058},    // Lavender Jade
            {30, 21060},    // Malachite
            {31, 21062},    // Moonstone
            {32, 21064},    // Onyx
            {33, 21065},    // Opal
            {34, 21066},    // Peridot
            {35, 21069},    // Red Garnet
            {36, 21070},    // Red Jade
            {37, 21071},    // Rose Quartz
            {38, 21072},    // Ruby
            {39, 21074},    // Sapphire
            {40, 21078},    // Smokey Quartz
            {41, 21079},    // Sunstone
            {42, 21081},    // Tiger Eye
            {43, 21082},    // Tourmaline
            {44, 21083},    // Turquoise
            {45, 21084},    // White Jade
            {46, 21085},    // White Quartz
            {47, 21086},    // White Sapphire
            {48, 21087},    // Yellow Garnet
            {49, 21088},    // Yellow Topaz
            {50, 21089},    // Zircon
            {51, 21055},    // Ivory
            {52, 21059},    // Leather
            {53, 20981},    // Armoredillo Hide
            {54, 21052},    // Gromnie Hide
            {55, 20991},    // Reedshark Hide
            {56, 0},        // ======= Metal =======
            {57, 21042},    // Brass
            {58, 20982},    // Bronze
            {59, 21045},    // Copper
            {60, 20984},    // Gold
            {61, 20986},    // Iron
            {62, 21068},    // Pyreal
            {63, 21077},    // Silver
            {64, 20993},    // Steel
            {65, 0},        // ======= Stone =======
            {66, 20980},    // Alabaster
            {67, 20985},    // Granite
            {68, 21061},    // Marble
            {69, 21063},    // Obsidian
            {70, 21073},    // Sandstone
            {71, 21075},    // Serpentine
            {72, 0},        // ======= Wood =======
            {73, 21047},    // Ebony
            {74, 20988},    // Mahogany
            {75, 20989},    // Oak
            {76, 20990},    // Pine
            {77, 21080}     // Teak
        };

        /// <summary>Lowercased, letters-only enum name => material, for every material that has a salvage bag.</summary>
        private static readonly Dictionary<string, MaterialType> byKey = BuildKeyMap();

        private static Dictionary<string, MaterialType> BuildKeyMap()
        {
            var map = new Dictionary<string, MaterialType>(StringComparer.Ordinal);

            foreach (var value in Enum.GetValues(typeof(MaterialType)).Cast<MaterialType>())
            {
                if (!TryGetBagWcid(value, out _))
                    continue;

                map[Normalize(value.ToString())] = value;
            }

            return map;
        }

        /// <summary>Lowercases the text and drops every character that is not a letter.</summary>
        private static string Normalize(string text)
        {
            var sb = new StringBuilder(text.Length);

            foreach (var c in text)
            {
                if (char.IsLetter(c))
                    sb.Append(char.ToLowerInvariant(c));
            }

            return sb.ToString();
        }

        /// <summary>
        /// Parses player text such as "tiger eye", "TigerEye" or "  amethyst " to a material that has a salvage bag.
        /// Null, empty, unknown text and category headers (Cloth, Gems, ...) return false.
        /// </summary>
        public static bool TryParse(string text, out MaterialType material)
        {
            material = default;

            if (string.IsNullOrEmpty(text))
                return false;

            var key = Normalize(text);

            return key.Length > 0 && byKey.TryGetValue(key, out material);
        }

        /// <summary>The player-facing name: the forge's DisplayName when it has one, else the enum name split before each capital.</summary>
        public static string DisplayName(MaterialType material)
        {
            if (SalvageForge.MaterialTable.TryGetValue(material, out var info))
                return info.DisplayName;

            var name = material.ToString();
            var sb = new StringBuilder(name.Length + 2);

            for (var i = 0; i < name.Length; i++)
            {
                if (i > 0 && char.IsUpper(name[i]))
                    sb.Append(' ');

                sb.Append(name[i]);
            }

            return sb.ToString();
        }

        /// <summary>TRUE when the batch forge can make a Hammer in this material.</summary>
        public static bool IsForgeable(MaterialType material) => SalvageForge.MaterialTable.ContainsKey(material);

        /// <summary>The salvage bag wcid for a material; false for a category header or a material with no bag.</summary>
        public static bool TryGetBagWcid(MaterialType material, out uint wcid)
        {
            if (BagWcidByMaterial.TryGetValue((int)material, out var value) && value != 0)
            {
                wcid = (uint)value;
                return true;
            }

            wcid = 0;
            return false;
        }
    }
}
