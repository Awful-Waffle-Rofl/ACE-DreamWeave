namespace ACE.Server.HealthFeed
{
    /// <summary>Kind byte of the S2C HealthUpdate header (Docs/WebClient/health-feed-v1.md).</summary>
    public enum HealthFeedKind : byte
    {
        Snapshot = 0,
        Delta = 1,
        Disabled = 2,
    }

    /// <summary>One entry of a HealthUpdate. <see cref="HealthPercent.Full"/> clears the creature's value.</summary>
    public readonly struct HealthFeedEntry
    {
        public HealthFeedEntry(uint guid, byte percent)
        {
            Guid = guid;
            Percent = percent;
        }

        public uint Guid { get; }
        public byte Percent { get; }
    }

    /// <summary>A creature whose health the feed can read. The version rises on every health or enchantment change.</summary>
    public interface IHealthFeedSource
    {
        uint HealthFeedGuid { get; }
        int HealthFeedVersion { get; }
        byte ReadHealthPercent();
    }

    /// <summary>The percent rule of Docs/WebClient/health-feed-v1.md.</summary>
    public static class HealthPercent
    {
        public const byte Full = 100;

        /// <summary>
        /// 0 means no health left, 100 means full. Anything between is 100 x current / maximum rounded down and kept
        /// within 1 to 99, so a hurt creature never reads 100 and a living one never reads 0.
        /// </summary>
        public static byte Of(uint current, uint max)
        {
            if (current == 0)
                return 0;

            if (current >= max)
                return Full;

            // max > current >= 1 here; widened, since 100 x current overflows a uint from about 43 million
            var percent = (ulong)current * 100 / max;

            return percent < 1 ? (byte)1 : percent > 99 ? (byte)99 : (byte)percent;
        }
    }
}
