using System.Collections.Generic;

namespace ACE.Server.DebuffFeed
{
    /// <summary>Kind byte of the S2C DebuffUpdate header (Docs/WebClient/debuff-feed-v1.md).</summary>
    public enum DebuffFeedKind : byte
    {
        Snapshot = 0,
        Delta = 1,
        Disabled = 2,
    }

    /// <summary>One debuff on a creature: its spell id and the seconds left (<see cref="NoExpiry"/> when it never expires).</summary>
    public readonly struct DebuffSpell
    {
        public const float NoExpiry = -1f;

        public DebuffSpell(uint spellId, float remainingSeconds)
        {
            SpellId = spellId;
            RemainingSeconds = remainingSeconds;
        }

        public uint SpellId { get; }
        public float RemainingSeconds { get; }
    }

    /// <summary>One entry of a DebuffUpdate. An empty <see cref="Spells"/> list clears the creature's debuffs.</summary>
    public sealed class DebuffFeedEntry
    {
        public uint Guid;
        public IReadOnlyList<DebuffSpell> Spells;
    }

    /// <summary>A creature whose debuffs the feed can read. The version rises by one on every enchantment change.</summary>
    public interface IDebuffFeedSource
    {
        uint DebuffFeedGuid { get; }
        int DebuffFeedVersion { get; }
        IReadOnlyList<DebuffSpell> ReadDebuffs();
    }
}
