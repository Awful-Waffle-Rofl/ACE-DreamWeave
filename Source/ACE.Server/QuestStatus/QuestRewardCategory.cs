using System;
using System.Collections.Generic;

namespace ACE.Server.QuestStatus
{
    /// <summary>
    /// What kind of thing a quest reward is, as a bit mask the quest tracker's reward filter reads. The bit positions are a FROZEN
    /// CONTRACT (copied into the web client): never renumber, only fill the reserved bits 29-31.
    /// </summary>
    [Flags]
    public enum QuestRewardCategory : uint
    {
        None = 0,
        HeavyWeapon = 1u << 0,
        LightWeapon = 1u << 1,
        FinesseWeapon = 1u << 2,
        TwoHandedWeapon = 1u << 3,
        MissileWeapon = 1u << 4,
        Caster = 1u << 5,
        Shield = 1u << 6,
        Head = 1u << 7,
        Chest = 1u << 8,
        Arms = 1u << 9,
        Hands = 1u << 10,
        Legs = 1u << 11,
        Feet = 1u << 12,
        Clothing = 1u << 13,
        Cloak = 1u << 14,
        Ring = 1u << 15,
        Bracelet = 1u << 16,
        Necklace = 1u << 17,
        Trinket = 1u << 18,
        Sigil = 1u << 19,
        Xp = 1u << 20,
        Luminance = 1u << 21,
        Skill = 1u << 22,
        Currency = 1u << 23,
        Key = 1u << 24,
        RandomLoot = 1u << 25,
        Title = 1u << 26,
        Consumable = 1u << 27,
        OtherItem = 1u << 28,
    }

    /// <summary>The stable lowerCamelCase token of each category bit, for content-lint and the TSV tool.</summary>
    public static class QuestRewardCategories
    {
        /// <summary>Token by bit index (0-28). Bits 29-31 are reserved and have no token.</summary>
        public static IReadOnlyList<string> Tokens { get; } = new[]
        {
            "heavyWeapon", "lightWeapon", "finesseWeapon", "twoHandedWeapon", "missileWeapon", "caster", "shield",
            "head", "chest", "arms", "hands", "legs", "feet", "clothing", "cloak",
            "ring", "bracelet", "necklace", "trinket", "sigil",
            "xp", "luminance", "skill", "currency", "key", "randomLoot", "title", "consumable", "otherItem",
        };

        /// <summary>The token of one single-bit category, or null for None, a multi-bit value or a reserved bit.</summary>
        public static string Token(QuestRewardCategory category)
        {
            var bits = (uint)category;

            if (bits == 0 || (bits & (bits - 1)) != 0)
                return null;

            var index = System.Numerics.BitOperations.TrailingZeroCount(bits);
            return index < Tokens.Count ? Tokens[index] : null;
        }

        /// <summary>The category for a token (case-insensitive), or null when unknown.</summary>
        public static QuestRewardCategory? FromToken(string token)
        {
            for (var i = 0; i < Tokens.Count; i++)
                if (string.Equals(Tokens[i], token, StringComparison.OrdinalIgnoreCase))
                    return (QuestRewardCategory)(1u << i);

            return null;
        }
    }
}
